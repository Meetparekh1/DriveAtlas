using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.IO;

namespace SmartDiskHub.Desktop.Controls;

public sealed class Wave : Control
{
    protected override void OnRender(DrawingContext dc)
    {
        for(int i=0;i<30;i++)
        {
            double t=i/29d, w=ActualWidth,h=ActualHeight;
            var curve=new StreamGeometry();
            using(var c=curve.Open())
            {
                c.BeginFigure(new Point(0,h*(.83-.24*t)),false,false);
                c.BezierTo(new(w*.37,h*(1.35-t)),new(w*.55,h*(-.65+1.8*t)),new(w,h*(.38-.35*t)),true,false);
            }
            dc.DrawGeometry(null,new Pen(Foreground,.72),curve);
        }
    }
}

public sealed class Gauge : Control
{
    public static readonly DependencyProperty PercentProperty=DependencyProperty.Register(nameof(Percent),
        typeof(double),typeof(Gauge),new FrameworkPropertyMetadata(0d,FrameworkPropertyMetadataOptions.AffectsRender));
    public double Percent { get=>(double)GetValue(PercentProperty); set=>SetValue(PercentProperty,value); }

    protected override void OnRender(DrawingContext dc)
    {
        double d=Math.Min(ActualHeight,ActualWidth),r=d*.445;
        var center=new Point(ActualWidth/2,ActualHeight/2);
        dc.DrawEllipse(null,new Pen(Background,d*.105),center,r,r);
        if(Percent<=0)return;
        var pen=new Pen(Foreground,d*.105){StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round};
        if(Percent>=100){dc.DrawEllipse(null,pen,center,r,r);return;}
        var a=Percent*Math.PI/50;
        var arc=new StreamGeometry();
        using(var c=arc.Open())
        {
            c.BeginFigure(new(center.X,center.Y-r),false,false);
            c.ArcTo(new(center.X+r*Math.Sin(a),center.Y-r*Math.Cos(a)),new(r,r),0,
                Percent>50,SweepDirection.Clockwise,true,false);
        }
        dc.DrawGeometry(null,pen,arc);
    }
}

public sealed class FileIcon : Border
{
    public static readonly DependencyProperty ItemProperty=DependencyProperty.Register(nameof(Item),
        typeof(object),typeof(FileIcon),new PropertyMetadata(null,(o,e)=>((FileIcon)o).Update(e.NewValue)));
    public object Item { get=>GetValue(ItemProperty); set=>SetValue(ItemProperty,value); }
    internal static (string Label,string Ink,string Fill) Logo(string name)=>Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".psd" or ".psb"=>("Ps","#31A8FF","#001E36"),
        ".prproj"=>("Pr","#9999FF","#00005B"),
        ".aep"=>("Ae","#C1A6FF","#170054"),
        ".ai"=>("Ai","#FF9A00","#330000"),
        ".xlsx" or ".xls"=>("X","White","#107C41"),
        ".docx" or ".doc"=>("W","White","#185ABD"),
        ".pptx" or ".ppt"=>("P","White","#C43E1C"),
        ".drp"=>("Resolve","White","#1B2240"),
        ".blend"=>("Blender","White","Transparent"),
        ".pdf"=>("PDF","White","#CA2525"),
        _=>("","","")
    };
    private void Update(object item)
    {
        var result=item as CatalogueResultViewModel;
        var logo=Logo(result?.Name??item as string??"");
        bool mapped=logo.Label.Length>0 && (result==null || result.Kind=="File");
        CornerRadius=new CornerRadius(6);
        if(!mapped)
        {
            Background=Brushes.Transparent;
            var symbol=new System.Windows.Shapes.Path { Stretch=Stretch.Uniform, Margin=new Thickness(4),StrokeThickness=1.7,
                StrokeLineJoin=PenLineJoin.Round,Data=Geometry.Parse(result?.IsFolder==true
                    ?"M2 5 Q2 3 4 3 H10 L14 7 H24 Q26 7 26 9 V21 Q26 23 24 23 H4 Q2 23 2 21Z"
                    :"M5 2 H17 L24 9 V28 H5 Z M17 2 V9 H24 M9 15 H20 M9 20 H17") };
            symbol.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"AccentBrush");
            Child=symbol;
            return;
        }
        var converter=new BrushConverter();
        Background=(Brush)converter.ConvertFromString(logo.Fill)!;
        if(logo.Label is "Blender" or "Resolve" or "PDF")
        {
            var canvas=new Canvas { Width=32,Height=32 };
            void Shape(string path,string color)=>canvas.Children.Add(new System.Windows.Shapes.Path
                { Data=Geometry.Parse(path),Fill=(Brush)new BrushConverter().ConvertFromString(color)! });
            if(logo.Label=="Resolve")
            {
                Shape("M16 16 C1 0 31 0 16 16","#42D4FF");
                Shape("M16 17 C38 12 21 40 16 17","#FF5569");
                Shape("M15 17 C12 39 -6 14 15 17","#FFE243");
            }
            else if(logo.Label=="Blender")
            {
                Shape("M2 12 L15 12 L10 6 Q9 3 13 4 L27 13 A11 9 0 1 1 7 20 L2 23 Q0 22 1 20 L9 15 H2Z","#F57920");
                Shape("M11 20 A7 6 0 1 0 25 20 A7 6 0 1 0 11 20","White");
                Shape("M13 20 A5 4 0 1 0 23 20 A5 4 0 1 0 13 20","#1687CF");
            }
            else canvas.Children.Add(new System.Windows.Shapes.Path { Stroke=Brushes.White,StrokeThickness=1.5,
                Data=Geometry.Parse("M12 24 C22 5 15 2 14 7 C14 20 31 25 27 19 C24 14 3 20 5 25 Q7 29 12 24") });
            Child=new Viewbox { Child=canvas };
            return;
        }
        Child=new TextBlock
        {
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,
            Text=logo.Label,FontSize=15,FontWeight=FontWeights.Bold,
            Foreground=(Brush)converter.ConvertFromString(logo.Ink)!
        };
    }
}

public sealed class Hourglass : Control
{
    private readonly RotateTransform _turn=new();
    public Hourglass()
    {
        RenderTransformOrigin=new Point(.5,.5);
        RenderTransform=_turn;
    }
    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        if(SystemParameters.ClientAreaAnimation)
            _turn.BeginAnimation(RotateTransform.AngleProperty,new DoubleAnimation(0,180,TimeSpan.FromMilliseconds(650))
                { EasingFunction=new CubicEase{EasingMode=EasingMode.EaseInOut} });
    }
    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawGeometry(null,new Pen(Foreground,1.8),Geometry.Parse("M2,2H20 M2,22H20 M4,2 Q4,9 11,12 Q18,15 18,22 M18,2 Q18,9 11,12 Q4,15 4,22"));
        dc.DrawGeometry(Background,null,Geometry.Parse("M7,6H15L11,10Z M6,20H16L11,15Z"));
    }
}
