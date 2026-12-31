using System.Reflection;
using OpenSmash.Visuals;

/// <summary>The bar of the shaders' preparation, shown and hidden without one (the real one: ShaderGateDesktopChecks.cs).</summary>
static class ShaderBar
{
    static void Set(ClassicSurface s, string field, object value) => typeof(ClassicSurface).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(s, value);

    public static void Show(ClassicSurface s, float part, string detail = "")
    {
        Set(s, "_shaderFrac", part); Set(s, "_shaderDetail", detail); Set(s, "_shaderUi", true); s.InvalidateVisual();
    }

    public static void Hide(ClassicSurface s) { Set(s, "_shaderUi", false); s.InvalidateVisual(); }
}
