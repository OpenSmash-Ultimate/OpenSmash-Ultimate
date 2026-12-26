using SkiaSharp;

static class ReferenceImages
{
    // A screen's name here compares it, on Windows, with References/<name>.png. The original launcher's references went with
    // its look (References/README.md); a new one is added only once a person has looked the screen over.
    static readonly HashSet<string> Names = [];
    public static void Compare(string name,byte[] png)
    {
        if(!OperatingSystem.IsWindows()||!Names.Contains(name))return;
        using var expected=SKBitmap.Decode(Path.Combine(AppContext.BaseDirectory,"References",name+".png"));
        using var actual=SKBitmap.Decode(png);
        if(expected.Width!=actual.Width||expected.Height!=actual.Height||expected.ColorType!=actual.ColorType)throw new Exception(name+": reference image format changed.");
        var a=expected.GetPixelSpan();var b=actual.GetPixelSpan();int differences=0,x0=int.MaxValue,y0=int.MaxValue,x1=-1,y1=-1;
        for(int y=0;y<expected.Height;y++)for(int x=0;x<expected.Width;x++)
            if(!a.Slice(y*expected.RowBytes+x*4,4).SequenceEqual(b.Slice(y*actual.RowBytes+x*4,4))){differences++;x0=Math.Min(x0,x);y0=Math.Min(y0,y);x1=Math.Max(x1,x);y1=Math.Max(y1,y);}
        if(differences!=0)throw new Exception($"{name}: {differences} pixels differ from its reference (x {x0}-{x1}, y {y0}-{y1}).");
        Console.WriteLine("PASS reference: "+name+" (zero differing pixels)");
    }
}
