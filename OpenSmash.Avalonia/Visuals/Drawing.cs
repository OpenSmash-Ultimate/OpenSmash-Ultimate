// Portable drawing primitives for the original launcher's immediate-mode artwork.
// Coordinates, paths, colours and typography come from OpenSmash.Launcher; Skia
// replaces GDI+ so the same artwork can be drawn on every supported desktop.
using System.Drawing;
using SkiaSharp;
#pragma warning disable CS0618 // Compatibility facade preserves the original Skia text measurements.

namespace OpenSmash.Visuals;

enum StringAlignment { Near, Center, Far }
[Flags] enum StringFormatFlags { NoWrap = 1, LineLimit = 2, MeasureTrailingSpaces = 4 }
enum StringTrimming { EllipsisCharacter, EllipsisWord, EllipsisPath }
enum FontStyle { Regular, Bold }
enum GraphicsUnit { Pixel }
enum CombineMode { Intersect }
enum LinearGradientMode { Horizontal, Vertical }
enum LineJoin { Miter, Round }
sealed class StringFormat : IDisposable
{
    public StringAlignment Alignment, LineAlignment;
    public StringTrimming Trimming;
    public StringFormatFlags FormatFlags;
    public bool Typographic;
    public static StringFormat GenericTypographic => new() {Typographic=true};
    public object Clone() => MemberwiseClone();
    public void Dispose() { }
}
// A face of the system, or one from a file in Assets. The file is its name then: the weights of one family can have the same family name.
sealed class FontFamily(SKTypeface face, string? file = null)
{
    public SKTypeface Face { get; } = face;
    public string Name { get; } = file ?? face.FamilyName;
}
sealed class Font(FontFamily family, float size, FontStyle style = FontStyle.Regular, GraphicsUnit unit = GraphicsUnit.Pixel) : IDisposable
{
    public Font(string family, float size, FontStyle style = FontStyle.Regular, GraphicsUnit unit = GraphicsUnit.Pixel)
        : this(new FontFamily(SKTypeface.FromFamilyName(family, style == FontStyle.Bold ? SKFontStyle.Bold : SKFontStyle.Normal)), size, style, unit) { }
    public FontFamily FontFamily { get; } = family;
    public string Name => FontFamily.Name;
    public float Size { get; } = size;
    public FontStyle Style { get; } = style;
    public GraphicsUnit Unit { get; } = unit;
    public SKPaint Paint(Color color) => new() { Typeface = FontFamily.Face, TextSize = Size,
        IsAntialias = true, SubpixelText = true, Color = Graphics.C(color), IsStroke = false,
        FakeBoldText=Style==FontStyle.Bold&&FontFamily.Face.FontStyle.Weight<600 };
    public void Dispose() { }
}
abstract class Brush : IDisposable
{
    internal abstract SKPaint Paint();
    public virtual void Dispose() { }
}
sealed class SolidBrush(Color color) : Brush
{
    public Color Color { get; } = color;
    internal override SKPaint Paint() => new() { Color = Graphics.C(Color), IsAntialias = true };
}
sealed class ColorBlend(int count)
{
    public Color[] Colors = new Color[count];
    public float[] Positions = new float[count];
}
sealed class LinearGradientBrush(RectangleF rect, Color from, Color to, LinearGradientMode mode) : Brush
{
    public ColorBlend? InterpolationColors;
    internal override SKPaint Paint() => new() { IsAntialias = true, IsDither = true,
        Shader = SKShader.CreateLinearGradient(new(rect.Left, rect.Top),
            mode == LinearGradientMode.Horizontal ? new(rect.Right, rect.Top) : new(rect.Left, rect.Bottom),
            InterpolationColors?.Colors.Select(Graphics.C).ToArray() ?? [Graphics.C(from), Graphics.C(to)],
            InterpolationColors?.Positions ?? [0, 1], SKShaderTileMode.Clamp) };
}
sealed class PathGradientBrush(GraphicsPath path) : Brush
{
    public Color CenterColor;
    public Color[] SurroundColors = [Color.Transparent];
    internal override SKPaint Paint()
    {
        var r = path.Path.Bounds;
        return new SKPaint { IsAntialias=true, IsDither=true, Shader=SKShader.CreateRadialGradient(
            new(r.MidX,r.MidY), r.Width/2, [Graphics.C(CenterColor),Graphics.C(SurroundColors[0])],
            [0,1],SKShaderTileMode.Clamp, SKMatrix.CreateScale(1,r.Height/r.Width,r.MidX,r.MidY)) };
    }
}
sealed class Pen(Color color, float width = 1) : IDisposable
{
    public Color Color=>color;
    public float Width=>width;
    public LineJoin LineJoin;
    internal SKPaint Paint() => new() { Color = Graphics.C(color), StrokeWidth = width,
        Style = SKPaintStyle.Stroke, StrokeJoin = LineJoin == LineJoin.Round ? SKStrokeJoin.Round : SKStrokeJoin.Miter, IsAntialias = true };
    public void Dispose() { }
}
sealed class GraphicsPath : IDisposable
{
    public SKPath Path { get; } = new();
    public void AddRectangle(RectangleF r) {Path.AddRect(Graphics.R(r));}
    public void AddEllipse(RectangleF r) {Path.AddOval(Graphics.R(r));}
    public void AddPolygon(PointF[] points)
    {
        Path.MoveTo(points[0].X, points[0].Y);
        foreach (var point in points.Skip(1)) Path.LineTo(point.X, point.Y);
        Path.Close();
    }
    public void AddArc(float x, float y, float w, float h, float start, float sweep) {Path.ArcTo(new(x,y,x+w,y+h), start, sweep, false);}
    public void AddString(string text, FontFamily family, int style, float size, PointF point, StringFormat format)
    {
        text=Faces.Stops(text);
        using var paint = new Font(family, size, (FontStyle)style).Paint(Color.White);
        using var textPath = paint.Outline(text, point.X, point.Y - paint.FontMetrics.Ascent);
        Path.AddPath(textPath);
    }
    /// <summary>every point moved, as text drawn on a tilted surface</summary>
    public void Warp(Perspective to)
    {
        Path.Transform(to.Native);
    }
    /// <summary>shapes inside another are holes in it</summary>
    public void Holes(){Path.FillType=SKPathFillType.EvenOdd;}   // (GDI+ does so by itself)
    public void CloseFigure() {Path.Close();}
    public RectangleF GetBounds() {var r = Path.TightBounds; return new(r.Left, r.Top, r.Width, r.Height); }
    public void Dispose() {Path.Dispose();}
}
/// <summary>a w x h box seen at an angle: its corners land on four given points</summary>
readonly struct Perspective
{
    readonly float _a,_b,_c,_d,_e,_f,_g,_h;
    public Perspective(float w,float h,PointF tl,PointF tr,PointF br,PointF bl)
    {
        float sx=tl.X-tr.X+br.X-bl.X,sy=tl.Y-tr.Y+br.Y-bl.Y,dx1=tr.X-br.X,dx2=bl.X-br.X,dy1=tr.Y-br.Y,dy2=bl.Y-br.Y,det=dx1*dy2-dx2*dy1;
        float g=(sx*dy2-dx2*sy)/det,k=(dx1*sy-sx*dy1)/det;
        (_a,_b,_c)=((tr.X-tl.X+g*tr.X)/w,(bl.X-tl.X+k*bl.X)/h,tl.X);
        (_d,_e,_f)=((tr.Y-tl.Y+g*tr.Y)/w,(bl.Y-tl.Y+k*bl.Y)/h,tl.Y);
        (_g,_h)=(g/w,k/h);
    }
    public PointF At(float x,float y){float z=_g*x+_h*y+1;return new((_a*x+_b*y+_c)/z,(_d*x+_e*y+_f)/z);}
    public SKMatrix Native=>new(){ScaleX=_a,SkewX=_b,TransX=_c,SkewY=_d,ScaleY=_e,TransY=_f,Persp0=_g,Persp1=_h,Persp2=1};
}
sealed class GraphicsState(int count) { public int Count { get; } = count; }
sealed class Matrix(float a,float b,float c,float d,float x,float y)
{
    public SKMatrix Native => new() { ScaleX=a,SkewY=b,SkewX=c,ScaleY=d,TransX=x,TransY=y,Persp2=1 };
}
sealed class Bitmap : IDisposable
{
    SKBitmap? _scaled;
    public byte[]? Encoded { get; }
    SKBitmap? _native; Shot? _shot; SKImage? _image,_small;
    public SKBitmap Native { get=>_native??=Painted(); private set=>_native=value; }
    public int Width => _native?.Width??_w;
    public int Height => _native?.Height??_h;
    readonly int _w,_h;
    /// <summary>a frame of the window, as it is written down (WindowFrame.cs)</summary>
    public Bitmap(Shot shot,int w,int h) {(_shot,_w,_h)=(shot,w,h);}
    internal Shot? Shot => _shot;
    internal SKPicture? Written => _drawn;
    SKPicture? _drawn;
    // (what CardPictures.cs keeps of it, under its lock: its points on the card, when it was last shown, in how many frames without them)
    internal SKImage? OnCard;internal long Shown;internal int Frames;internal bool Wanted,Gone;bool _lent;
    internal bool Kept => _drawn!=null;
    internal SKPicture Lend() {_lent=true;return _drawn!;}
    internal void Leave() {if(!_lent){_drawn?.Dispose();_drawn=null;}}
    internal void GiveBack() {_lent=false;if(Gone){_drawn?.Dispose();_drawn=null;}}
    /// <summary>a kept picture, only written down. Its points are painted beside the window and given to the graphics card (CardPictures.cs);
    /// until they are there, the card works it out from what is written.</summary>
    public static Bitmap ForCard(int w,int h,Action<Graphics> paint)
    {
        using var recorder=new SKPictureRecorder();
        using(var g=Graphics.ForCard(recorder.BeginRecording(new SKRect(0,0,w,h)),true))paint(g);
        return new Bitmap(recorder.EndRecording(),w,h);
    }
    Bitmap(SKPicture drawn,int w,int h) {(_drawn,_w,_h)=(drawn,w,h);}
    SKBitmap Painted()
    {
        var all=new SKBitmap(_w,_h,SKColorType.Bgra8888,SKAlphaType.Premul);all.Erase(SKColors.Transparent);
        using(var c=new SKCanvas(all))c.DrawPicture(_drawn??_shot!.Picture);return all;
    }
    // For the graphics card: the same points, not copied. They must not change any more, or the card would go on showing the old ones.
    internal SKImage Image() {if(_drawn!=null)return _image??=SKImage.FromPicture(_drawn,new SKSizeI(_w,_h));if(_image==null){Native.SetImmutable();_image=SKImage.FromBitmap(Native);}return _image;}
    internal SKImage Image(int w,int h) {if(_small==null||_small.Width!=w||_small.Height!=h){_small?.Dispose();var one=Scaled(w,h);one.SetImmutable();_small=SKImage.FromBitmap(one);}return _small;}
    public Bitmap(int w, int h) { Native = new(w,h, SKColorType.Bgra8888, SKAlphaType.Premul); Native.Erase(SKColors.Transparent); }
    public Bitmap(SKBitmap bitmap) { Native = bitmap; }
    /// <summary>what came from a server or a file, read; null when it is no picture (SKBitmap.Decode throws then, in the middle of a frame)</summary>
    internal static SKBitmap? Read(byte[] file)
    {
        if(file.Length==0)return null;
        using var data=SKData.CreateCopy(file);using var codec=SKCodec.Create(data);return codec==null?null:SKBitmap.Decode(codec);
    }
    public Bitmap(byte[] encoded) {Encoded=encoded;Native=SKBitmap.Decode(encoded);}
    // Skia: a large image drawn small (the 512px emblem in a 34px header) is resampled once per size, not every frame.
    internal SKBitmap Scaled(int w,int h)
    {
        if(_scaled==null||_scaled.Width!=w||_scaled.Height!=h){_scaled?.Dispose();_scaled=Native.Resize(new SKImageInfo(w,h,Native.ColorType,Native.AlphaType),new SKSamplingOptions(SKCubicResampler.Mitchell));}
        return _scaled??Native;
    }
    internal static bool Shrinks(Bitmap image,Rectangle dest)=>image._drawn==null&&dest.Width>0&&dest.Height>0&&dest.Width*2<=image.Width&&dest.Height*2<=image.Height;
    public void Dispose() {if(_drawn!=null)CardPictures.Leave(this);_image?.Dispose();_small?.Dispose();_scaled?.Dispose();_native?.Dispose();_shot?.Release();_shot=null;}
}
sealed class Graphics(SKCanvas canvas, bool owns = false) : IDisposable
{
    bool _gridFit;
    public bool GridFit {get=>_gridFit;set=>_gridFit=value;}
    public static Graphics ForFrame(SKCanvas canvas,int w,int h,IntPtr pixels,int stride)
    {
        return new(canvas){_frame=(w,h,pixels,stride)};
    }
    /// <summary>what is written down for the graphics card to draw (WindowFrame.cs)</summary>
    public static Graphics ForCard(SKCanvas canvas,bool kept=false)=>new(canvas){OnCard=true,_kept=kept};
    /// <summary>whether this goes to the card for one frame only, and not into a kept picture</summary>
    public bool EveryFrame => OnCard&&!_kept;
    /// <summary>a shape in triangles (three points each) and its outline (two points for each line), without an outline for the processor to paint</summary>
    public void FillSolid(Color c,PointF[] triangles,PointF[] edges)
    {
        using var p=new SKPaint{Color=new SKColor(c.R,c.G,c.B,c.A)};
        canvas.DrawVertices(SKVertexMode.Triangles,triangles.Select(t=>new SKPoint(t.X,t.Y)).ToArray(),null,null,p);
        p.IsAntialias=true;p.IsStroke=true;p.StrokeWidth=1;   // (triangles have hard edges)
        // (not along the end of what is painted: there half of the line would lie over what the shape leaves free, and nothing is seen of the other half)
        var m=canvas.TotalMatrix;canvas.GetDeviceClipBounds(out var end);
        for(int i=0;i+1<edges.Length;i+=2)
        {
            SKPoint from=m.MapPoint(edges[i].X,edges[i].Y),to=m.MapPoint(edges[i+1].X,edges[i+1].Y);
            bool Along(float a,float b,float at)=>MathF.Abs(a-at)<1&&MathF.Abs(b-at)<1;
            if(Along(from.X,to.X,end.Left)||Along(from.X,to.X,end.Right)||Along(from.Y,to.Y,end.Top)||Along(from.Y,to.Y,end.Bottom))continue;
            canvas.DrawLine(edges[i].X,edges[i].Y,edges[i+1].X,edges[i+1].Y,p);
        }
    }
    bool _kept;   // (a picture that is kept, not a frame of the window)
    public bool OnCard {get;private init;}
    /// <summary>whether an earlier frame of the window lies in what was drawn</summary>
    public bool HoldsShot {get;private set;}
    void DrawOnCard(Bitmap image,RectangleF r,float alpha,SKSamplingOptions how,SKBlendMode blend=SKBlendMode.SrcOver)
    {
        using var p=new SKPaint{Color=SKColors.White.WithAlpha((byte)(255*alpha)),BlendMode=blend};
        if(image.Shot is {Nested:false} shot)
        {
            HoldsShot=true;int save=canvas.Save();canvas.Translate(r.X,r.Y);canvas.Scale(r.Width/image.Width,r.Height/image.Height);canvas.ClipRect(new SKRect(0,0,image.Width,image.Height));
            canvas.DrawPicture(shot.Picture,alpha<1?p:null);canvas.RestoreToCount(save);return;
        }
        if(!_kept&&image.Kept&&CardPictures.Shown(image) is {} there){canvas.DrawImage(there,R(r),how,p);return;}
        var dest=Rectangle.Round(r);
        // (a kept picture within another, point for point: written into it. As an image, painting it would keep
        // the render thread waiting for as long as another thread paints a picture that has it too, 250 ms for the ground of a menu)
        if(_kept&&alpha>=1&&blend==SKBlendMode.SrcOver&&dest==r&&image.Written is {} drawn&&dest.Width==image.Width&&dest.Height==image.Height)
        {
            var m=canvas.TotalMatrix;
            if(m.ScaleX==1&&m.ScaleY==1&&m.SkewX==0&&m.SkewY==0)
            {   // (on whole points, as a copy of it would lie)
                int save=canvas.Save();canvas.SetMatrix(SKMatrix.CreateTranslation(MathF.Round(m.TransX+r.X),MathF.Round(m.TransY+r.Y)));
                canvas.ClipRect(new SKRect(0,0,image.Width,image.Height));canvas.DrawPicture(drawn);canvas.RestoreToCount(save);return;
            }
        }
        canvas.DrawImage(!_moving&&Bitmap.Shrinks(image,dest)?image.Image(dest.Width,dest.Height):image.Image(),R(r),how,p);
    }
    /// <summary>images resized roughly but fast: for a picture that is on the move</summary>
    public bool Moving {get=>_moving;set=>_moving=value;}
    bool _moving;
    (int W,int H,IntPtr Pixels,int Stride) _frame;
    // A page that is moved and scaled, drawn to the window by all cores at once, each its own rows. (Skia; not under a curved clip)
    bool DrawInBands(Bitmap image,RectangleF r,float alpha,bool same=false)
    {
        if(!_moving&&!same||_frame.Pixels==IntPtr.Zero||(long)image.Width*image.Height<500_000||!canvas.IsClipRect||!canvas.GetDeviceClipBounds(out var clip))return false;
        int n=Math.Clamp(Environment.ProcessorCount,1,8);if(n<2)return false;
        canvas.Flush();var matrix=canvas.TotalMatrix;var frame=_frame;using var pixels=image.Native.PeekPixels();using var source=SKImage.FromPixels(pixels);
        Parallel.For(0,n,i=>
        {
            int from=clip.Top+clip.Height*i/n,to=clip.Top+clip.Height*(i+1)/n;if(to<=from)return;
            using var surface=SKSurface.Create(new SKImageInfo(frame.W,to-from,SKColorType.Bgra8888,SKAlphaType.Premul),frame.Pixels+from*frame.Stride,frame.Stride);
            using var p=new SKPaint{Color=SKColors.White.WithAlpha((byte)(255*alpha))};var c=surface.Canvas;
            c.ClipRect(new SKRect(clip.Left,0,clip.Right,to-from));c.Translate(0,-from);c.Concat(in matrix);c.DrawImage(source,R(r),new SKSamplingOptions(same?SKFilterMode.Nearest:SKFilterMode.Linear),p);c.Flush();
        });
        return true;
    }
    public SKCanvas Canvas => canvas;
    public static SKColor C(Color c) => new(c.R,c.G,c.B,c.A);
    public static SKRect R(RectangleF r) => new(r.Left,r.Top,r.Right,r.Bottom);
    public static Graphics FromImage(Bitmap image)
    {
        return new(new SKCanvas(image.Native),true){_frame=(image.Width,image.Height,image.Native.GetPixels(),image.Native.RowBytes)};
    }
    public GraphicsState Save() => new(canvas.Save());
    public void Restore(GraphicsState state) {canvas.RestoreToCount(state.Count);}
    public void TranslateTransform(float x, float y) {canvas.Translate(x,y);}
    public void RotateTransform(float degrees) {canvas.RotateDegrees(degrees);}
    public void ScaleTransform(float x, float y) {canvas.Scale(x,y);}
    public void MultiplyTransform(Matrix matrix) { var m=matrix.Native; canvas.Concat(in m); }
    public void SetClip(RectangleF r, CombineMode mode) {canvas.ClipRect(R(r));}
    public void SetClip(RectangleF r) {canvas.ClipRect(R(r));}
    public void SetClip(GraphicsPath path, CombineMode mode) {canvas.ClipPath(path.Path,SKClipOperation.Intersect,true);}
    public void FillPath(Brush b, GraphicsPath path) {using var p = b.Paint(); canvas.DrawPath(path.Path,p); }
    public void DrawPath(Pen pen, GraphicsPath path) {using var p = pen.Paint(); canvas.DrawPath(path.Path,p); }
    public void FillRectangle(Brush b, float x, float y, float w, float h) {using var p = b.Paint(); canvas.DrawRect(x,y,Math.Max(0,w),Math.Max(0,h),p); }
    public void FillRectangle(Brush b, RectangleF r) => FillRectangle(b,r.X,r.Y,r.Width,r.Height);
    public void DrawRectangle(Pen pen,float x,float y,float w,float h)
    {using var p=pen.Paint();canvas.DrawRect(x,y,w,h,p);}
    public void FillPolygon(Brush b, PointF[] points) { using var p = new GraphicsPath(); p.AddPolygon(points); FillPath(b,p); }
    public void DrawLine(Pen pen, float x, float y, float x2, float y2) {using var p = pen.Paint(); canvas.DrawLine(x,y,x2,y2,p); }
    public void DrawLines(Pen pen, PointF[] points) {for(int i=1;i<points.Length;i++) DrawLine(pen,points[i-1].X,points[i-1].Y,points[i].X,points[i].Y); }
    public void FillEllipse(Brush b,float x,float y,float w,float h) {using var p = b.Paint(); canvas.DrawOval(new SKRect(x,y,x+w,y+h),p); }
    public void FillEllipse(Brush b,RectangleF r) => FillEllipse(b,r.X,r.Y,r.Width,r.Height);
    public void DrawEllipse(Pen b,float x,float y,float w,float h) {using var p = b.Paint(); canvas.DrawOval(new SKRect(x,y,x+w,y+h),p); }
    /// <summary>an image at twice its size, each of its points as four</summary>
    public void DrawDoubled(Bitmap image,float x,float y)
    {
        var to=new RectangleF(MathF.Round(x),MathF.Round(y),image.Width*2,image.Height*2);
        if(OnCard){DrawOnCard(image,to,1,new(SKFilterMode.Nearest));return;}
        if(DrawInBands(image,to,1,true))return;
        using var p=new SKPaint{FilterQuality=SKFilterQuality.None};canvas.DrawBitmap(image.Native,R(to),p);
    }
    public void DrawImageUnscaled(Bitmap image,int x,int y) {if(OnCard){DrawOnCard(image,new RectangleF(x,y,image.Width,image.Height),1,new(SKFilterMode.Nearest));return;}canvas.DrawBitmap(image.Native,x,y);}
    public void DrawImage(Bitmap image, RectangleF r, float alpha=1)
    {
        var dest=Rectangle.Round(r);
        // (a kept picture is made for the whole points that hold it, a part of one larger than its place: resized for that, it would cost ten times as much and be soft)
        if(!_moving&&image.Width-r.Width is >=0 and <1&&image.Height-r.Height is >=0 and <1)dest=new(dest.X,dest.Y,image.Width,image.Height);
        bool same=!_moving&&dest.Width==image.Width&&dest.Height==image.Height;   // (pixel for pixel: nothing to smooth, and many times faster)
        if(OnCard)
        {
            bool grows=dest.Width>image.Width||dest.Height>image.Height;
            DrawOnCard(image,same?dest:r,alpha,same?new(SKFilterMode.Nearest):_moving?new(SKFilterMode.Linear):grows?new(SKCubicResampler.Mitchell):new(SKFilterMode.Linear,SKMipmapMode.Linear));return;
        }
        if(same?DrawInBands(image,dest,alpha,true):DrawInBands(image,r,alpha))return;
        using var p = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255*alpha)), FilterQuality=same?SKFilterQuality.None:_moving?SKFilterQuality.Low:SKFilterQuality.High }; canvas.DrawBitmap(!_moving&&Bitmap.Shrinks(image,dest)?image.Scaled(dest.Width,dest.Height):image.Native,same?R(dest):R(r),p);
    }
    public void DrawImage(Bitmap image,float x,float y,float w,float h)=>DrawImage(image,new RectangleF(x,y,w,h));
    public SizeF MeasureString(string text, Font font, int max=100000, StringFormat? format=null)
    {
        text=Faces.Stops(text);
        using var p=font.Paint(Color.White);p.SubpixelText=!GridFit;
        float pad=format?.Typographic==true?0:font.Size/3,lineH=p.FontSpacing+(format?.Typographic==true?0:font.Size/8);
        var lines=max<100000&&!((format?.FormatFlags.HasFlag(StringFormatFlags.NoWrap))??false)?Wrap(text,p,Math.Max(1,max-pad)):text.Split('\n').ToList();
        return new(lines.Max(p.Wide)+pad,lineH*lines.Count);
    }
    static List<string> Wrap(string text,SKPaint paint,float width)
    {
        var lines=new List<string>();
        foreach(string paragraph in text.Replace("\r","").Split('\n'))
        {
            string line="";
            foreach(var (word,space) in Words(paragraph))
            {
                string next=line+(space&&line.Length>0?" ":"")+word;
                if(paint.Wide(next)>width&&line.Length>0){lines.Add(line);line=word;}else line=next;
            }
            lines.Add(line);
        }
        return lines;
    }
    // The pieces a line can be broken between: words, and in Chinese and Japanese, which have no spaces, every character
    // but the punctuation that may not begin a line.
    static IEnumerable<(string Word,bool Space)> Words(string paragraph)
    {
        static bool Ideograph(char c)=>c is >='\u3040' and <='\u30ff' or >='\u3400' and <='\u9fff';
        const string stays="ーぁぃぅぇぉっゃゅょァィゥェォッャュョ";
        foreach(string word in paragraph.Split(' '))
        {
            int from=0;
            for(int i=1;i<word.Length;i++)
            {
                bool begins=Ideograph(word[i])&&!stays.Contains(word[i])&&word[i-1] is not ('「' or '（' or '“' or '『');
                bool ends=Ideograph(word[i-1])&&(char.IsAsciiLetterOrDigit(word[i])||word[i] is '「' or '（' or '“' or '『');
                if(!begins&&!ends)continue;
                yield return (word[from..i],from==0);from=i;
            }
            yield return (word[from..],from==0);
        }
    }
    public void DrawString(string text,Font font,Brush brush,float x,float y,StringFormat format)
        => DrawString(text,font,brush,new RectangleF(x,y,100000,100000),format,true);
    public void DrawString(string text,Font font,Brush brush,RectangleF rect,StringFormat format)
        => DrawString(text,font,brush,rect,format,false);
    void DrawString(string text,Font font,Brush brush,RectangleF rect,StringFormat format,bool point)
    {
        text=Faces.Stops(text);
        using var p=font.Paint(brush is SolidBrush solid?solid.Color:Color.White);
        p.SubpixelText=!GridFit;
        float padding=format.Typographic?0:font.Size/6;
        if(!point)rect=new RectangleF(rect.X+padding,rect.Y,Math.Max(1,rect.Width-2*padding),rect.Height);
        float lineH=p.FontSpacing+(format.Typographic?0:font.Size/8);
        var lines=new List<string>();
        if(!format.FormatFlags.HasFlag(StringFormatFlags.NoWrap) && !point)
        {
            lines=Wrap(text,p,rect.Width);
        }
        else lines.Add(text);
        int maxLines=point?lines.Count:Math.Max(1,(int)(rect.Height/lineH));
        if(lines.Count>maxLines) lines=lines.Take(maxLines).ToList();
        float top=point?rect.Y:format.LineAlignment switch { StringAlignment.Center=>rect.Y+(rect.Height-lines.Count*lineH)/2, StringAlignment.Far=>rect.Bottom-lines.Count*lineH, _=>rect.Y };
        int save=canvas.Save();
        if(!point) canvas.ClipRect(R(rect));
        foreach(string raw in lines)
        {
            string line=raw;
            if(!point && p.Wide(line)>rect.Width)
            {
                if(format.Trimming==StringTrimming.EllipsisPath)
                {
                    int n=line.Length/2;
                    while(n>0 && p.Wide(line[..n]+Faces.Dots+line[^n..])>rect.Width) n--;
                    line=n==0?Faces.Dots:line[..n]+Faces.Dots+line[^n..];
                }
                else { while(line.Length>0 && p.Wide(line+Faces.Dots)>rect.Width) line=line[..^1]; line+=Faces.Dots; }
            }
            float x=rect.X+(format.Alignment==StringAlignment.Center?(rect.Width-p.Wide(line))/2:format.Alignment==StringAlignment.Far?rect.Width-p.Wide(line):0);
            canvas.Write(line,x,top-p.FontMetrics.Ascent,p); top+=lineH;
        }
        canvas.RestoreToCount(save);
    }
    public void Dispose() {if(owns) canvas.Dispose(); }
}
