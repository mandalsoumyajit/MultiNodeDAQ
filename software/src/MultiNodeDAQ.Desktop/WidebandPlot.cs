using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
namespace MultiNodeDAQ.Desktop;

/// <param name="High">Null draws a line through Low, otherwise a vertical bar from Low to High at each point.</param>
public sealed record PlotSeries(string Name,Brush Color,double[] X,double?[] Low,double?[]? High=null,bool Dashed=false,bool Fill=false);
public sealed record PlotMark(double X,double Y,string Text);
public sealed record WidebandPlotData(string Title,string XLabel,string YLabel,double XMin,double XMax,PlotSeries[] Series,double? YMin=null,double? YMax=null,
    PlotMark[]? Marks=null,(double From,double To,string Text)[]? Gaps=null,(double Y,string Text)? Limit=null,bool Lanes=false,string Empty="No data");

/// <summary>Plot of the wideband tab: lines, ranges, marked gaps, marked lines and a limit.</summary>
public sealed class WidebandPlot : FrameworkElement
{
    private static readonly Brush Ink=Frozen("#233044"),Soft=Frozen("#5D6B7E"),Grid=Frozen("#E3E8EE"),Shade=Frozen("#F8E3AE"),Mark=Frozen("#B3261E");
    public static readonly Brush[] Axes=[Brushes.RoyalBlue,Brushes.SeaGreen,Brushes.DarkOrange];
    private WidebandPlotData? data;
    private Point? pointer;
    public WidebandPlotData? Data{get=>data;set{data=value;InvalidateVisual();}}
    public WidebandPlot(){MinHeight=110;ClipToBounds=true;MouseMove+=(_,e)=>{pointer=e.GetPosition(this);InvalidateVisual();};MouseLeave+=(_,_)=>{pointer=null;InvalidateVisual();};}
    public static Brush Frozen(string hex){var b=new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));b.Freeze();return b;}
    private FormattedText Format(string s,Brush brush,double size=11,bool bold=false)=>new(s,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,new Typeface(new FontFamily("Segoe UI"),FontStyles.Normal,bold?FontWeights.SemiBold:FontWeights.Normal,FontStretches.Normal),size,brush,VisualTreeHelper.GetDpi(this).PixelsPerDip);
    /// <summary>Round tick values inside a range.</summary>
    public static double[] Ticks(double from,double to,int about)
    {
        double span=to-from;if(!(span>0)||!double.IsFinite(span))return [];
        double raw=span/Math.Max(1,about),power=Math.Pow(10,Math.Floor(Math.Log10(raw))),step=new[]{1,2,2.5,5,10}.Select(m=>m*power).First(s=>s>=raw*.999);
        var list=new List<double>();for(double v=Math.Ceiling(from/step-1e-9)*step;v<=to+step*1e-9;v+=step)list.Add(Math.Abs(v)<step*1e-6?0:v);return list.ToArray();
    }
    private static string Number(double v)=>Math.Abs(v)>=1e6?(v/1e6).ToString("0.##",CultureInfo.InvariantCulture)+" M":v.ToString(Math.Abs(v)>=1000?"#,0":"0.####",CultureInfo.InvariantCulture);
    protected override void OnRender(DrawingContext dc)
    {
        double w=ActualWidth,h=ActualHeight;dc.DrawRectangle(Brushes.White,null,new Rect(0,0,w,h));if(w<140||h<90)return;
        if(data is not {} d){Put("No data",Soft,64,30);return;}
        var box=new Rect(64,24,w-80,h-62);Put(d.Title,Ink,box.X,2,12,true);
        double lo=d.YMin??double.PositiveInfinity,hi=d.YMax??double.NegativeInfinity;var points=d.Series.SelectMany(s=>s.Low.Concat(s.High??[])).Where(v=>v.HasValue&&double.IsFinite(v.Value)).Select(v=>v!.Value).ToArray();
        if(points.Length==0&&(d.Marks?.Length??0)==0){Put(d.Empty,Soft,box.X+8,box.Y+box.Height/2-8);if(d.Lanes)return;}
        if(d.Lanes){Lanes(dc,d,box);Horizontal(d,box);Cursor(d,box);return;}
        var all=points.Concat(d.Marks?.Select(m=>m.Y)??[]).ToArray();if(all.Length>0){if(d.YMin is null)lo=all.Min();if(d.YMax is null)hi=all.Max();}
        if(!double.IsFinite(lo)||!double.IsFinite(hi)){lo=d.YMin??0;hi=lo+1;}if(hi<=lo)hi=lo+1;
        double pad=(hi-lo)*.08;if(d.YMin is null)lo-=pad;if(d.YMax is null||all.Length>0&&all.Max()>hi)hi=Math.Max(hi,all.Length>0?all.Max():hi)+pad;
        double X(double x)=>box.X+(x-d.XMin)/(d.XMax-d.XMin)*box.Width;double Y(double y)=>box.Bottom-(y-lo)/(hi-lo)*box.Height;
        foreach(double t in Ticks(lo,hi,Math.Max(2,(int)(box.Height/32)))){dc.DrawLine(new Pen(Grid,1),new(box.X,Y(t)),new(box.Right,Y(t)));var f=Format(Number(t),Soft);dc.DrawText(f,new(box.X-6-f.Width,Y(t)-f.Height/2));}
        Horizontal(d,box);
        dc.PushClip(new RectangleGeometry(box));
        foreach(var s in d.Series)Draw(s,X,Y,box.Bottom);
        foreach(var m in d.Marks??[])
        {double x=X(m.X),y=Math.Max(box.Y+9,Y(m.Y)-3);var g=new StreamGeometry();using(var c=g.Open()){c.BeginFigure(new(x,y),true,true);c.LineTo(new(x-4.5,y-8),false,false);c.LineTo(new(x+4.5,y-8),false,false);}g.Freeze();dc.DrawGeometry(Mark,new Pen(Brushes.White,1),g);}
        if(d.Limit is {} limit){var pen=new Pen(Mark,1){DashStyle=DashStyles.Dash};dc.DrawLine(pen,new(box.X,Y(limit.Y)),new(box.Right,Y(limit.Y)));Put(limit.Text,Ink,box.X+6,Y(limit.Y)-16);}
        dc.Pop();
        var unit=Format(d.YLabel,Soft);dc.DrawText(unit,new(box.Right-unit.Width,4));Cursor(d,box);

        void Put(string s,Brush b,double x,double y,double size=11,bool bold=false)=>dc.DrawText(Format(s,b,size,bold),new(x,y));
        void Horizontal(WidebandPlotData q,Rect r)
        {
            dc.DrawLine(new Pen(Soft,1),r.BottomLeft,r.BottomRight);
            foreach(double t in Ticks(q.XMin,q.XMax,Math.Max(2,(int)(r.Width/90)))){double x=r.X+(t-q.XMin)/(q.XMax-q.XMin)*r.Width;dc.DrawLine(new Pen(Soft,1),new(x,r.Bottom),new(x,r.Bottom+4));var f=Format(Number(t),Soft);dc.DrawText(f,new(Math.Min(x-f.Width/2,w-f.Width-2),r.Bottom+5));}
            var l=Format(q.XLabel,Soft);dc.DrawText(l,new(r.X+(r.Width-l.Width)/2,r.Bottom+20));
        }
        void Draw(PlotSeries s,Func<double,double> px,Func<double,double> py,double bottom)
        {
            var pen=new Pen(s.Color,1.4){DashStyle=s.Dashed?DashStyles.Dash:DashStyles.Solid};pen.Freeze();var g=new StreamGeometry();
            using(var c=g.Open())
            {
                bool open=false;Point last=default;
                for(int i=0;i<s.X.Length&&i<s.Low.Length;i++)
                {
                    if(s.Low[i] is not {} a||!double.IsFinite(a)){Close();continue;}
                    double x=px(s.X[i]);
                    if(s.High is not null){double b=s.High[i]??a,top=py(b),low=py(a);if(low-top<1.4){low+=.7;top-=.7;}c.BeginFigure(new(x,low),false,false);c.LineTo(new(x,top),true,false);continue;}
                    if(!open){if(s.Fill){c.BeginFigure(new(x,bottom),true,true);c.LineTo(new(x,py(a)),false,false);}else c.BeginFigure(new(x,py(a)),false,false);open=true;}else c.LineTo(new(x,py(a)),!s.Fill,true);
                    last=new(x,py(a));
                }
                Close();
                void Close(){if(open&&s.Fill)c.LineTo(new(last.X,bottom),false,false);open=false;}
            }
            g.Freeze();dc.DrawGeometry(s.Fill?s.Color:null,s.Fill?null:pen,g);
        }
        void Lanes(DrawingContext _,WidebandPlotData q,Rect r)
        {
            // Every axis has its own strip around its middle. The scale is the same in all strips.
            int n=q.Series.Length;double[] mid=new double[n];double half=0;
            for(int a=0;a<n;a++){var v=q.Series[a].Low.Concat(q.Series[a].High??[]).Where(x=>x.HasValue).Select(x=>x!.Value).ToArray();if(v.Length==0)continue;mid[a]=(v.Max()+v.Min())/2;half=Math.Max(half,(v.Max()-v.Min())/2);}
            half=half<=0?1:new[]{1,1.5,2,3,4,5,6,8,10}.Select(m=>m*Math.Pow(10,Math.Floor(Math.Log10(half)))).First(v=>v>=half*.999);double strip=r.Height/n;
            double Px(double x)=>r.X+(x-q.XMin)/(q.XMax-q.XMin)*r.Width;
            dc.PushClip(new RectangleGeometry(r));
            foreach(var g in q.Gaps??[]){double x=Px(g.From),e=Px(g.To);dc.DrawRectangle(Shade,null,new Rect(x,r.Y,Math.Max(1.5,e-x),r.Height));}
            for(int a=0;a<n;a++){double c=r.Y+strip*(a+.5);dc.DrawLine(new Pen(Grid,1),new(r.X,c),new(r.Right,c));if(a>0)dc.DrawLine(new Pen(Grid,1),new(r.X,c-strip/2),new(r.Right,c-strip/2));int k=a;Draw(q.Series[a],Px,y=>c-(y-mid[k])/half*strip*.46,c);}
            foreach(var g in q.Gaps??[]){var f=Format(g.Text,Ink);double c=Math.Clamp((Px(g.From)+Px(g.To)-f.Width)/2,r.X+2,Math.Max(r.X+2,r.Right-f.Width-2));dc.DrawRectangle(Shade,null,new Rect(c-2,r.Y,f.Width+4,f.Height));dc.DrawText(f,new(c,r.Y));}
            dc.Pop();
            for(int a=0;a<n;a++){double c=r.Y+strip*(a+.5);dc.DrawRectangle(q.Series[a].Color,null,new Rect(r.X-10,c-7,4,14));var f=Format(q.Series[a].Name,Ink,12,true);dc.DrawText(f,new(r.X-16-f.Width,c-f.Height/2));}
            var u=Format($"Each strip ±{Number(half)} {q.YLabel} around its middle",Soft);dc.DrawText(u,new(r.Right-u.Width,4));
        }
        void Cursor(WidebandPlotData q,Rect r)
        {
            if(pointer is not {} p||!r.Contains(p)||q.Series.All(s=>s.X.Length==0)&&(q.Marks?.Length??0)==0)return;
            double x=q.XMin+(p.X-r.X)/r.Width*(q.XMax-q.XMin);var text=new List<string>{Number(Math.Round(x,3))+" "+q.XLabel[(q.XLabel.LastIndexOf('(')+1)..].TrimEnd(')')};
            foreach(var s in q.Series.Where(s=>s.X.Length>0))
            {int i=Array.BinarySearch(s.X,x);if(i<0){i=Math.Min(~i,s.X.Length-1);if(i>0&&x-s.X[i-1]<s.X[i]-x)i--;}string v=s.Low[i] is {} a?Number(Math.Round(a,2))+(s.High?[i] is {} b?" to "+Number(Math.Round(b,2)):""):"no data";text.Add(s.Name+": "+v);}
            foreach(var m in (q.Marks??[]).Where(m=>Math.Abs(m.X-x)/(q.XMax-q.XMin)*r.Width<8))text.Add(m.Text);
            dc.DrawLine(new Pen(Soft,1),new(p.X,r.Y),new(p.X,r.Bottom));var f=Format(string.Join("\n",text),Ink);double left=p.X+12+f.Width>r.Right?p.X-20-f.Width:p.X+12;
            dc.DrawRectangle(Brushes.White,new Pen(Soft,1),new Rect(left,r.Y+4,f.Width+8,f.Height+6));dc.DrawText(f,new(left+4,r.Y+7));
        }
    }
}
